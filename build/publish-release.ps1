param(
    [string]$Version = "",
    [string]$Runtime = "win-x64",
    [switch]$SkipBuild,
    # 默认只发 1.9 MB 的精简包 —— Gitee 附件配额 1 GB，完整包 65 MB 撑不了几版。
    # 有新机器要装机、需要完整包时再加这个开关：
    #   publish-release.ps1 -WithFull
    [switch]$WithFull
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
$zipPath = Join-Path $releaseRoot "M30TestApp.V2-v$Version-$Runtime-self-contained.zip"
# 精简包（framework-dependent，约 1.9 MB）：目标机装过一次 .NET 8 桌面运行时就够。
# **默认只发这个** —— 完整包 65 MB，Gitee 1 GB 配额扛不住每版都发。
$zipPathFramework = Join-Path $releaseRoot "M30TestApp.V2-v$Version-$Runtime-framework.zip"

if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot "package-framework.ps1") -Runtime $Runtime
    if ($WithFull) {
        & (Join-Path $PSScriptRoot "package-self-contained.ps1") -Runtime $Runtime
    }
}

if (-not (Test-Path -LiteralPath $zipPathFramework)) {
    throw "精简包不存在：$zipPathFramework"
}
if ($WithFull -and -not (Test-Path -LiteralPath $zipPath)) {
    throw "指定了 -WithFull，但完整包不存在：$zipPath"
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
v1.2.57 更新 —— 缺表格控件时直接弹下载地址

【新功能】
- 程序启动发现本机没装 WebView2 运行时，直接弹窗把下载地址摆在眼前，
  点「打开下载页」就自动开浏览器去装，不用再去别处找。
- 每个版本只弹一次（升级后会再弹一次）；装好运行时之后检测直接通过，不会再出现。
- 工位表同时照常自动降级为兼容表格，不影响干活。

【上一版 v1.2.56 主要内容】
- 修复万用表方案误报「电路板连接失败 COM3」：设备预检挪到「选择运行方案」
  应用之后执行，万用表方案会把电路板 / DAC 标成「未启用」而不是异常。
- 模式没配过时按方案脚本判断（Run:DmmAutoTest 即万用表方案）。

【v1.2.55 主要内容】
- 工位表页「工位范围」+「套用」：输入 19-25 就只留这 7 个工位，
  通道与 973 台号按工位号自动对位（19 号 → 973-2 的 101 / 电源 301）。
- 报表只按晶圆编号命名：去掉「型号」输入框，文件名与 C 列只用晶圆号，
  不再生成「型号/型号-时间」目录，文件平铺 + 桌面副本。
- 配置页「气路与参数 → 阀门配置」加阀门状态面板：勾完「反相」立刻能看到
  「正常 · 开=OPEN」/「反相 · 开=CLOSE」，可点开关、可刷新实际状态。
- 回退 v1.2.53 的 USB 通讯改动（现场确认那次报错是没装采集板卡，不是通讯问题），
  保留 v1.2.51 的 USB 接法支持。
- 新增免费总控制台方案（安装包外，见仓库 server 目录）：
  · Windows 内网：任意一台电脑双击 start-hub.bat 就能当控制台，不花钱；
  · 免费云：server\cloudflare 下的 Workers + D1 版本，不用买服务器。

【升级注意】
- 想只测某一段工位，用「工位范围」套用；恢复全部就输入 1-50 再套用一次，序列号会回填。
- 报表文件名变了：填了晶圆编号就是「晶圆编号.xlsx」，同名会覆盖，注意别重号。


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
Write-Host "Zip: $zipPathFramework（精简包，默认发布）"
if ($WithFull) { Write-Host "Zip: $zipPath（完整包）" }

$assets = @($zipPathFramework)
if ($WithFull -and (Test-Path -LiteralPath $zipPath)) {
    $assets += $zipPath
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
