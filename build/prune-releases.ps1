param(
    # 保留最新几个版本（按 vX.Y.Z 语义版本排序）。默认 5。
    [int]$Keep = 5,
    # 只打印将删除的清单，不实际删除。
    [switch]$DryRun
)

# 清理旧 Release：只删「发行版 + 附件」，**不动 git tag / commit**。
# 目的：Gitee 附件配额 1 GB，完整包 67 MB 一版，不清理发不了几版。
# 只处理 tag 形如 vX.Y.Z 的主版本；runtime-dotnet8 / f40-* / v20260602-* 这类不动。

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot

$ghToken = $env:GH_TOKEN
if ([string]::IsNullOrWhiteSpace($ghToken)) { $ghToken = $env:GITHUB_TOKEN }
$giteeToken = $env:GITEE_TOKEN

if ([string]::IsNullOrWhiteSpace($ghToken)) {
    $f = Join-Path $root "artifacts\.reltok_gh"
    if (Test-Path -LiteralPath $f) { $ghToken = (Get-Content -LiteralPath $f -Raw).Trim() }
}
if ([string]::IsNullOrWhiteSpace($giteeToken)) {
    $f = Join-Path $root "artifacts\.reltok_gitee"
    if (Test-Path -LiteralPath $f) { $giteeToken = (Get-Content -LiteralPath $f -Raw).Trim() }
}

function Get-VerKey {
    param([string]$Tag)
    if ($Tag -match '^v(\d+)\.(\d+)\.(\d+)$') {
        return [version]("{0}.{1}.{2}" -f $matches[1], $matches[2], $matches[3])
    }
    return $null
}

# 从一批 release 里挑出要删的：只算 vX.Y.Z，按版本降序，第 Keep+1 个之后的全删。
# 另：v20260602-104905 这种「v + 日期-时间」是早期临时 tag，不参与 Keep 计数，一律清掉
#     （代码仍在 tag 里，只是不再挂发行版和附件）。
# 不动：f40-*（另一条产品线）、runtime-dotnet8（运行时分发包）。
function Select-PruneList {
    param([object[]]$Releases)

    $versioned = @()
    $legacy = @()
    foreach ($r in $Releases) {
        $tag = [string]$r.tag_name
        if ($tag -match '^v\d{8}-\d{6}$') {
            $legacy += $r
            continue
        }
        $key = Get-VerKey $tag
        if ($null -ne $key) {
            $versioned += [pscustomobject]@{ Release = $r; Key = $key }
        }
    }

    $ordered = $versioned | Sort-Object -Property Key -Descending
    $keepTags = @($ordered | Select-Object -First $Keep | ForEach-Object { $_.Release.tag_name })
    $drop = @($ordered | Select-Object -Skip $Keep)

    return [pscustomobject]@{
        Keep = $keepTags
        Drop = @(@($drop | ForEach-Object { $_.Release }) + $legacy)
    }
}

# ───────────── Gitee ─────────────
if (-not [string]::IsNullOrWhiteSpace($giteeToken)) {
    $owner = "hl515"
    $repo = "m30-test-app"
    $baseUri = "https://gitee.com/api/v5/repos/$owner/$repo"

    Write-Host ""
    Write-Host "[Gitee] 读取发行版列表 ..."
    $all = @()
    for ($page = 1; $page -le 5; $page++) {
        $batch = Invoke-RestMethod -Uri "$baseUri/releases?access_token=$giteeToken&page=$page&per_page=100" -Method Get
        $batch = @($batch)
        if ($batch.Count -eq 0) { break }
        $all += $batch
        if ($batch.Count -lt 100) { break }
    }
    Write-Host "[Gitee] 共 $($all.Count) 个发行版"

    $plan = Select-PruneList -Releases $all
    Write-Host "[Gitee] 保留：$($plan.Keep -join ', ')"
    Write-Host "[Gitee] 待删 $($plan.Drop.Count) 个：$(($plan.Drop | ForEach-Object { $_.tag_name }) -join ', ')"

    if (-not $DryRun) {
        foreach ($r in $plan.Drop) {
            try {
                Invoke-RestMethod -Uri "$baseUri/releases/$($r.id)?access_token=$giteeToken" -Method Delete | Out-Null
                Write-Host "[Gitee] 已删除 release $($r.tag_name) (id=$($r.id))，tag 保留"
            }
            catch {
                Write-Warning "[Gitee] 删除 $($r.tag_name) 失败：$($_.Exception.Message)"
            }
        }
    }
}
else {
    Write-Warning "[Gitee] 无令牌，跳过"
}

# ───────────── GitHub ─────────────
if (-not [string]::IsNullOrWhiteSpace($ghToken)) {
    $headers = @{
        Authorization = "Bearer $ghToken"
        Accept        = "application/vnd.github+json"
        "X-GitHub-Api-Version" = "2022-11-28"
        "User-Agent"  = "M30TestApp-prune"
    }

    Write-Host ""
    Write-Host "[GitHub] 读取发行版列表 ..."
    $all = @()
    for ($page = 1; $page -le 5; $page++) {
        $batch = Invoke-RestMethod -Uri "https://api.github.com/repos/a534686350/M30TestApp/releases?per_page=100&page=$page" -Headers $headers -Method Get
        $batch = @($batch)
        if ($batch.Count -eq 0) { break }
        $all += $batch
        if ($batch.Count -lt 100) { break }
    }
    Write-Host "[GitHub] 共 $($all.Count) 个发行版"

    $plan = Select-PruneList -Releases $all
    Write-Host "[GitHub] 保留：$($plan.Keep -join ', ')"
    Write-Host "[GitHub] 待删 $($plan.Drop.Count) 个：$(($plan.Drop | ForEach-Object { $_.tag_name }) -join ', ')"

    if (-not $DryRun) {
        foreach ($r in $plan.Drop) {
            try {
                Invoke-RestMethod -Uri "https://api.github.com/repos/a534686350/M30TestApp/releases/$($r.id)" -Headers $headers -Method Delete | Out-Null
                Write-Host "[GitHub] 已删除 release $($r.tag_name) (id=$($r.id))，tag 保留"
            }
            catch {
                Write-Warning "[GitHub] 删除 $($r.tag_name) 失败：$($_.Exception.Message)"
            }
        }
    }
}
else {
    Write-Warning "[GitHub] 无令牌，跳过"
}

Write-Host ""
if ($DryRun) { Write-Host "DryRun 完成，未删除任何东西。" }
else { Write-Host "清理完成：只保留最新 $Keep 个版本可下载，git tag / commit 全部保留。" }
