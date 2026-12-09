param(
    [string]$Version = "",
    [string]$Runtime = "win-x64",
    [switch]$SkipBuild,
    # 默认发**完整包**（自包含 .NET 8，约 65 MB）—— 现场机器解压即用，
    # 不用先装 .NET 8 Desktop Runtime。2026-12-09 老板定：
    # 「上传下载还是回到以前的下载整体完整包，几十 M 那种，优先 gitee」。
    # 需要小包（目标机已装运行时）时再加这个开关：
    #   publish-release.ps1 -WithFramework
    [switch]$WithFramework,
    # 发布后自动清理旧发行版，只保留最新这么多个可下载（tag / commit 一律不动）。
    # 设 0 表示不清理。
    [int]$KeepReleases = 5
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "src\M30TestApp.Wpf\M30TestApp.Wpf.csproj"

# 版本单一来源是根目录 Directory.Build.props（csproj 不再直接携带 Version）。
# 用正则直接读文本：早先用 [xml] 对象模型，在部分宿主环境下取不到值时
# 会静默回退成 0.0.0。
if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $root "Directory.Build.props"
    if (Test-Path -LiteralPath $propsPath) {
        $propsText = Get-Content -LiteralPath $propsPath -Raw -Encoding UTF8
        $verMatch = [regex]::Match($propsText, '<Version>([0-9][^<]*)</Version>')
        if ($verMatch.Success) {
            $Version = $verMatch.Groups[1].Value.Trim()
        }
    }
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "Cannot resolve version from Directory.Build.props"
}

$releaseRoot = Join-Path $root "artifacts\release"
# 完整包（自包含，约 65 MB）：默认发布。现场机器不用装 .NET 运行时。
$zipPath = Join-Path $releaseRoot "M30TestApp.V2-v$Version-$Runtime-self-contained.zip"
# 精简包（framework-dependent，约 1.9 MB）：仅在 -WithFramework 时附带。
$zipPathFramework = Join-Path $releaseRoot "M30TestApp.V2-v$Version-$Runtime-framework.zip"

if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot "package-self-contained.ps1") -Runtime $Runtime
    if ($WithFramework) {
        & (Join-Path $PSScriptRoot "package-framework.ps1") -Runtime $Runtime
    }
}

if (-not (Test-Path -LiteralPath $zipPath)) {
    throw "完整包不存在：$zipPath"
}
if ($WithFramework -and -not (Test-Path -LiteralPath $zipPathFramework)) {
    throw "指定了 -WithFramework，但精简包不存在：$zipPathFramework"
}

$ghToken = $env:GH_TOKEN
if ([string]::IsNullOrWhiteSpace($ghToken)) {
    $ghToken = $env:GITHUB_TOKEN
}

$giteeToken = $env:GITEE_TOKEN

# 环境变量没设时，回退读仓库里的发版令牌文件（两个文件都在 .gitignore 里，不进版本库）。
# 以前只认环境变量，每次发版都要先手动 Get-Content 塞进 $env:GH_TOKEN 才能跑，容易忘。
if ([string]::IsNullOrWhiteSpace($ghToken)) {
    $ghTokenFile = Join-Path $root "artifacts\.reltok_gh"
    if (Test-Path -LiteralPath $ghTokenFile) {
        $ghToken = (Get-Content -LiteralPath $ghTokenFile -Raw).Trim()
        Write-Host "GH_TOKEN 未设置，已从 artifacts\.reltok_gh 读取"
    }
}
if ([string]::IsNullOrWhiteSpace($giteeToken)) {
    $giteeTokenFile = Join-Path $root "artifacts\.reltok_gitee"
    if (Test-Path -LiteralPath $giteeTokenFile) {
        $giteeToken = (Get-Content -LiteralPath $giteeTokenFile -Raw).Trim()
        Write-Host "GITEE_TOKEN 未设置，已从 artifacts\.reltok_gitee 读取"
    }
}

if ([string]::IsNullOrWhiteSpace($ghToken) -and [string]::IsNullOrWhiteSpace($giteeToken)) {
    throw "找不到发版令牌：请设置 GH_TOKEN / GITEE_TOKEN 环境变量，或把令牌写入 artifacts\.reltok_gh 与 artifacts\.reltok_gitee。"
}
if ([string]::IsNullOrWhiteSpace($ghToken)) {
    Write-Warning "GH_TOKEN not set; skipping GitHub release."
}
if ([string]::IsNullOrWhiteSpace($giteeToken)) {
    Write-Warning "GITEE_TOKEN not set; skipping Gitee release."
}

$releaseNotes = @"
v1.2.60 更新 —— 方案新建 / 删除修好了

【修复】
- 「新建方案」以前只建一个空文件夹，不生成方案文件；而方案下拉扫的是 ini 文件，
  所以新建完下拉里什么都没有，还留下一个永远用不上的空文件夹。
  现在弹框输入名字，建文件夹的同时生成一个默认型号「默认」，建完下拉里立刻能选。
- 「新建型号」同样改成弹框输名字；修掉新建后内部记录没更新、
  下次保存会把上一个型号文件挪走的隐患。
- 「删除当前方案」删完先刷新列表再选下一个，不再出现「删了还显示、再点保存又活过来」。
  方案文件夹删空时会问要不要连空文件夹一起删，不再自动生成时间戳垃圾方案。
- 改名保存撞上同名方案时会提示并中止，不再静默覆盖别人的方案。
- 修一个危险边界：删除配置根目录下的方案时，空文件夹判断会指向配置根目录本身，
  误点「是」可能把整个方案库删掉。现在根目录方案不参与删文件夹。
- 启动时按扁平索引定位当前方案，根目录方案不会再被错误显示成某个文件夹下的。

【上一版 v1.2.59 主要内容】
- 报表只留数据目录一份，桌面不再生成副本；命名改为「编号 日期 时间.xlsx」。


Self-contained win-x64 build. .NET 8.0 runtime is included.
"@


function Invoke-GitHubRelease {
    param(
        [string]$Tag,
        [string]$Title,
        [string]$Body,
        [string[]]$Files
    )

    if ([string]::IsNullOrWhiteSpace($ghToken)) {
        Write-Warning "GH_TOKEN not set; skipping GitHub release."
        return $null
    }

    $headers = @{
        Authorization = "Bearer $ghToken"
        Accept        = "application/vnd.github+json"
        "X-GitHub-Api-Version" = "2022-11-28"
        "User-Agent"  = "M30TestApp-release-script"
    }

    $existing = $null
    try {
        $existing = Invoke-RestMethod `
            -Uri "https://api.github.com/repos/a534686350/M30TestApp/releases/tags/$Tag" `
            -Headers $headers `
            -Method Get
    }
    catch {
        if ($_.Exception.Response -and $_.Exception.Response.StatusCode.value__ -ne 404) {
            throw
        }
    }

    if ($existing -and $existing.id) {
        Write-Host "GitHub release $Tag already exists (id=$($existing.id))."
        $release = $existing
    }
    else {
        $payload = @{
            tag_name = $Tag
            name     = $Title
            body     = $Body
            draft    = $false
            prerelease = $false
        } | ConvertTo-Json

        $release = Invoke-RestMethod `
            -Uri "https://api.github.com/repos/a534686350/M30TestApp/releases" `
            -Headers $headers `
            -Method Post `
            -Body $payload `
            -ContentType "application/json; charset=utf-8"

        Write-Host "Created GitHub release $Tag (id=$($release.id))."
    }

    # 已经有同名资产就跳过（重跑补发时不会重复上传，也不会因为 422 报错中断）
    $have = @()
    if ($release.assets) { $have = @($release.assets | ForEach-Object { $_.name }) }

    foreach ($file in $Files) {
        if (-not (Test-Path -LiteralPath $file)) {
            Write-Warning "GitHub: 跳过不存在的文件 $file"
            continue
        }

        $assetName = [IO.Path]::GetFileName($file)
        if ($have -contains $assetName) {
            Write-Host "GitHub asset 已存在，跳过：$assetName"
            continue
        }

        $uploadUri = "$($release.upload_url -replace '\{\?name,label\}', '')?name=$([Uri]::EscapeDataString($assetName))"
        $contentType = "application/octet-stream"
        if ($assetName -like "*.zip") { $contentType = "application/zip" }

        Invoke-RestMethod `
            -Uri $uploadUri `
            -Headers @{
                Authorization = "Bearer $ghToken"
                Accept        = "application/vnd.github+json"
                "X-GitHub-Api-Version" = "2022-11-28"
                "User-Agent"  = "M30TestApp-release-script"
                "Content-Type" = $contentType
            } `
            -Method Post `
            -InFile $file `
            -OutVariable uploadedAsset | Out-Null

        Write-Host "Uploaded GitHub asset: $assetName"
    }

    return $release
}

function Invoke-GiteeRelease {
    param(
        [string]$Tag,
        [string]$Title,
        [string]$Body,
        [string[]]$Files
    )

    if ([string]::IsNullOrWhiteSpace($giteeToken)) {
        Write-Warning "GITEE_TOKEN not set; skipping Gitee release."
        return
    }

    $owner = "hl515"
    $repo = "m30-test-app"
    $baseUri = "https://gitee.com/api/v5/repos/$owner/$repo"

    function Find-GiteeReleaseByTag {
        $releases = Invoke-RestMethod `
            -Uri "$baseUri/releases?access_token=$giteeToken&page=1&per_page=100" `
            -Method Get
        return @($releases) | Where-Object { $_.tag_name -eq $Tag } | Select-Object -First 1
    }

    $existing = $null
    try {
        $existing = Invoke-RestMethod `
            -Uri "$baseUri/releases/tags/$Tag?access_token=$giteeToken" `
            -Method Get
    }
    catch {
        if ($_.Exception.Response -and $_.Exception.Response.StatusCode.value__ -ne 404) {
            throw
        }
    }

    if ($existing -and $existing.id) {
        Write-Host "Gitee release $Tag already exists (id=$($existing.id))."
        $releaseId = $existing.id
    }
    else {
        $existing = Find-GiteeReleaseByTag
        if ($existing -and $existing.id) {
            Write-Host "Gitee release $Tag already exists (id=$($existing.id))."
            $releaseId = $existing.id
        }
        else {
            try {
                $payload = @{
                    access_token = $giteeToken
                    tag_name = $Tag
                    name = $Title
                    body = $Body
                    target_commitish = "main"
                    prerelease = $false
                } | ConvertTo-Json

                $created = Invoke-RestMethod `
                    -Uri "$baseUri/releases" `
                    -Method Post `
                    -Body $payload `
                    -ContentType "application/json; charset=utf-8"

                $releaseId = $created.id
                Write-Host "Created Gitee release $Tag (id=$releaseId)."
            }
            catch {
                $message = $_.ErrorDetails.Message
                if ([string]::IsNullOrWhiteSpace($message)) {
                    $message = $_.Exception.Message
                }

                if ($message -notmatch "tag already exists|already exists") {
                    throw
                }

                $existing = Find-GiteeReleaseByTag
                if (-not ($existing -and $existing.id)) {
                    throw
                }

                $releaseId = $existing.id
                Write-Host "Gitee release $Tag already exists (id=$releaseId)."
            }
        }
    }

    # 已有同名附件就跳过，避免重跑补发时重复上传。
    # 注意：Gitee 的 GET /releases/{id} 用 access_token 查会 401（接口不接受 query token），
    # 所以从列表接口里找（Find-GiteeReleaseByTag 返回的项自带 assets）。
    $have = @()
    try {
        $detail = Find-GiteeReleaseByTag
        if ($detail -and $detail.assets) { $have = @($detail.assets | ForEach-Object { $_.name }) }
    }
    catch {
        Write-Warning "Gitee: 读取已有附件失败，按没有处理：$($_.Exception.Message)"
    }

    foreach ($file in $Files) {
        if (-not (Test-Path -LiteralPath $file)) {
            Write-Warning "Gitee: 跳过不存在的文件 $file"
            continue
        }

        $assetName = [IO.Path]::GetFileName($file)
        if ($have -contains $assetName) {
            Write-Host "Gitee asset 已存在，跳过：$assetName"
            continue
        }

        $boundary = "----gitee-release-" + [Guid]::NewGuid().ToString("N")
        $fileBytes = [IO.File]::ReadAllBytes($file)
        $lf = "`r`n"
        $multipartBytes = New-Object System.Collections.Generic.List[byte]

        function Add-Text([string]$text) {
            $bytes = [Text.Encoding]::UTF8.GetBytes($text)
            $multipartBytes.AddRange($bytes)
        }

        Add-Text "--$boundary$lf"
        Add-Text "Content-Disposition: form-data; name=`"access_token`"$lf$lf$giteeToken$lf"
        Add-Text "--$boundary$lf"
        Add-Text "Content-Disposition: form-data; name=`"file`"; filename=`"$assetName`"$lf"
        Add-Text "Content-Type: application/octet-stream$lf$lf"
        $multipartBytes.AddRange($fileBytes)
        Add-Text "$lf--$boundary--$lf"

        Invoke-RestMethod `
            -Uri "$baseUri/releases/$releaseId/attach_files" `
            -Method Post `
            -ContentType "multipart/form-data; boundary=$boundary" `
            -Body $multipartBytes.ToArray() | Out-Null

        Write-Host "Uploaded Gitee asset: $assetName"
    }
}

$tag = "v$Version"
$title = "M30TestApp V2 v$Version"

Write-Host "Publishing $title ..."
Write-Host "Zip: $zipPath（完整包，默认发布）"
if ($WithFramework) { Write-Host "Zip: $zipPathFramework（精简包）" }

$assets = @($zipPath)
if ($WithFramework -and (Test-Path -LiteralPath $zipPathFramework)) {
    $assets += $zipPathFramework
}

# 现场多数环境只有 Gitee 能通 —— **Gitee 先发**，它失败才算整体失败；
# GitHub 只做备份渠道，失败只警告不阻断。
Write-Host ""
Write-Host "[Gitee] 开始发布 ..."
Invoke-GiteeRelease -Tag $tag -Title $title -Body $releaseNotes -Files $assets

Write-Host ""
Write-Host "[GitHub] 开始发布 ..."
$ghRelease = $null
try {
    $ghRelease = Invoke-GitHubRelease -Tag $tag -Title $title -Body $releaseNotes -Files $assets
}
catch {
    Write-Warning "GitHub release failed (network or API): $($_.Exception.Message)"
    Write-Warning "GitHub 渠道跳过，稍后网络恢复可用同一命令重跑补发（已存在的 release 会复用）。"
}

Write-Host ""
Write-Host "Done."
Write-Host "Gitee : https://gitee.com/hl515/m30-test-app/releases/tag/$tag  （现场主力）"
if ($ghRelease -and $ghRelease.html_url) {
    Write-Host "GitHub: $($ghRelease.html_url)"
} else {
    Write-Host "GitHub: 未发布（网络不通或未提供 GH_TOKEN）"
}

# ── 发完顺手清旧版 ──
# 只删「发行版 + 附件」，git tag / commit 全部保留（代码永远在）。
# Gitee 附件配额 1 GB，完整包 67 MB 一版，不清理发不了几版。
if ($KeepReleases -gt 0) {
    Write-Host ""
    Write-Host "[清理] 只保留最新 $KeepReleases 个版本可下载 ..."
    try {
        & (Join-Path $PSScriptRoot "prune-releases.ps1") -Keep $KeepReleases
    }
    catch {
        Write-Warning "清理旧发行版失败（不影响本次发布）：$($_.Exception.Message)"
    }
}
