param(
    [string]$Tag = "runtime-dotnet8"
)

# 把 .NET 8 桌面运行时安装包发到一个**固定**的发行版（tag: runtime-dotnet8）。
# 所有程序版本共用这一个 —— 现场新机器装一次，之后只下几 MB 的精简包。
#
# 用法（先跑一次 build/package-framework.ps1 出精简包，再跑本脚本发运行时）：
#   powershell -File build\publish-runtime.ps1
#
# 安装包来源：https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe
# 放 artifacts\runtime\windowsdesktop-runtime-8.0-win-x64.exe

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$file = Join-Path $root "artifacts\runtime\windowsdesktop-runtime-8.0-win-x64.exe"
if (-not (Test-Path -LiteralPath $file)) {
    throw "运行时安装包不存在：$file`n先下载：https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe"
}

$assetName = [IO.Path]::GetFileName($file)
$title = ".NET 8 桌面运行时（新机器装一次）"
$body = @"
这是 M30TestApp 精简包依赖的 .NET 8 Desktop Runtime（x64），**只需装一次**。

安装顺序：
1. 下本页这个 windowsdesktop-runtime-8.0-win-x64.exe，双击安装（约 1 分钟）
2. 再下载对应版本的 M30TestApp.V2-vX.Y.Z-win-x64-framework.zip（约 2 MB）
3. 解压覆盖到程序目录，启动

已经装过运行时的机器，以后每版只下那个 2 MB 的 framework 包就行，不用再装。

如果不想装运行时：下 self-contained 完整包（约 65 MB），解压即用，不需要这一步。
"@

# ── 令牌 ────────────────────────────────────────────────────────────────
$ghToken = $env:GH_TOKEN
if ([string]::IsNullOrWhiteSpace($ghToken)) { $ghToken = $env:GITHUB_TOKEN }
$giteeToken = $env:GITEE_TOKEN
if ([string]::IsNullOrWhiteSpace($ghToken)) {
    $p = Join-Path $root "artifacts\.reltok_gh"
    if (Test-Path -LiteralPath $p) { $ghToken = (Get-Content -LiteralPath $p -Raw).Trim() }
}
if ([string]::IsNullOrWhiteSpace($giteeToken)) {
    $p = Join-Path $root "artifacts\.reltok_gitee"
    if (Test-Path -LiteralPath $p) { $giteeToken = (Get-Content -LiteralPath $p -Raw).Trim() }
}
if ([string]::IsNullOrWhiteSpace($ghToken) -and [string]::IsNullOrWhiteSpace($giteeToken)) {
    throw "找不到发版令牌：artifacts\.reltok_gh / artifacts\.reltok_gitee"
}

# ── GitHub ──────────────────────────────────────────────────────────────
if (-not [string]::IsNullOrWhiteSpace($ghToken)) {
    $headers = @{
        Authorization = "Bearer $ghToken"
        Accept        = "application/vnd.github+json"
        "X-GitHub-Api-Version" = "2022-11-28"
        "User-Agent"  = "M30TestApp-release-script"
    }

    $release = $null
    try {
        $release = Invoke-RestMethod -Uri "https://api.github.com/repos/a534686350/M30TestApp/releases/tags/$Tag" -Headers $headers -Method Get
        Write-Host "GitHub release $Tag 已存在 (id=$($release.id))"
    }
    catch {
        if (-not ($_.Exception.Response -and $_.Exception.Response.StatusCode.value__ -eq 404)) { throw }
    }

    if (-not ($release -and $release.id)) {
        $payload = @{ tag_name = $Tag; name = $title; body = $body; draft = $false; prerelease = $false } | ConvertTo-Json
        $release = Invoke-RestMethod -Uri "https://api.github.com/repos/a534686350/M30TestApp/releases" -Headers $headers -Method Post -Body $payload -ContentType "application/json; charset=utf-8"
        Write-Host "Created GitHub release $Tag (id=$($release.id))"
    }

    $have = @()
    if ($release.assets) { $have = @($release.assets | ForEach-Object { $_.name }) }
    if ($have -contains $assetName) {
        Write-Host "GitHub: 附件已存在，跳过 $assetName"
    }
    else {
        $uploadUri = "$($release.upload_url -replace '\{\?name,label\}', '')?name=$([Uri]::EscapeDataString($assetName))"
        Invoke-RestMethod -Uri $uploadUri -Headers @{
            Authorization = "Bearer $ghToken"
            Accept        = "application/vnd.github+json"
            "X-GitHub-Api-Version" = "2022-11-28"
            "User-Agent"  = "M30TestApp-release-script"
            "Content-Type" = "application/octet-stream"
        } -Method Post -InFile $file | Out-Null
        Write-Host "Uploaded GitHub asset: $assetName"
    }
}

# ── Gitee ───────────────────────────────────────────────────────────────
if (-not [string]::IsNullOrWhiteSpace($giteeToken)) {
    $baseUri = "https://gitee.com/api/v5/repos/hl515/m30-test-app"

    $release = $null
    try {
        $release = Invoke-RestMethod -Uri "$baseUri/releases/tags/$Tag?access_token=$giteeToken" -Method Get
    }
    catch {
        if (-not ($_.Exception.Response -and $_.Exception.Response.StatusCode.value__ -ne 404)) { throw }
    }

    if (-not ($release -and $release.id)) {
        $payload = @{
            access_token = $giteeToken
            tag_name     = $Tag
            name         = $title
            body         = $body
            target_commitish = "main"
            prerelease   = $false
        } | ConvertTo-Json

        $release = Invoke-RestMethod -Uri "$baseUri/releases" -Method Post -Body $payload -ContentType "application/json; charset=utf-8"
        Write-Host "Created Gitee release $Tag (id=$($release.id))"
    }
    else {
        Write-Host "Gitee release $Tag 已存在 (id=$($release.id))"
    }

    $have = @()
    if ($release.assets) { $have = @($release.assets | ForEach-Object { $_.name }) }
    if ($have -contains $assetName) {
        Write-Host "Gitee: 附件已存在，跳过 $assetName"
    }
    else {
        $boundary = "----gitee-runtime-" + [Guid]::NewGuid().ToString("N")
        $fileBytes = [IO.File]::ReadAllBytes($file)
        $lf = "`r`n"
        $buf = New-Object System.Collections.Generic.List[byte]

        function Add-Text([string]$text) {
            $buf.AddRange([Text.Encoding]::UTF8.GetBytes($text))
        }

        Add-Text "--$boundary$lf"
        Add-Text "Content-Disposition: form-data; name=`"access_token`"$lf$lf$giteeToken$lf"
        Add-Text "--$boundary$lf"
        Add-Text "Content-Disposition: form-data; name=`"file`"; filename=`"$assetName`"$lf"
        Add-Text "Content-Type: application/octet-stream$lf$lf"
        $buf.AddRange($fileBytes)
        Add-Text "$lf--$boundary--$lf"

        Invoke-RestMethod -Uri "$baseUri/releases/$($release.id)/attach_files" -Method Post `
            -ContentType "multipart/form-data; boundary=$boundary" -Body $buf.ToArray() | Out-Null
        Write-Host "Uploaded Gitee asset: $assetName"
    }
}

Write-Host ""
Write-Host "Done."
Write-Host "GitHub: https://github.com/a534686350/M30TestApp/releases/tag/$Tag"
Write-Host "Gitee : https://gitee.com/hl515/m30-test-app/releases/tag/$Tag"
